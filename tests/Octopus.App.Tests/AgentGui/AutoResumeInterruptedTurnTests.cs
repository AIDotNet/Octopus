using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Issue #334: a turn the previous run left unfinished is continued on the next start.</summary>
public sealed class AutoResumeInterruptedTurnTests
{
    [AvaloniaFact]
    public async Task Interrupted_turn_continues_by_itself_on_start()
    {
        var (window, vm, item, factory) = OpenRestoredAgent(interrupted: true, autoResume: true);
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => factory.Created.Count > 0);
            var session = factory.Created[^1];
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            var expected = AppLangResources.Get(AppLangResourceKind.AgentGuiResumeInterruptedTurnPrompt);
            await WaitUntilAsync(() => session.SentPrompts.Any(p => p.Text == expected));

            Assert.False(item.PendingTurn);
            Assert.False(vm.ShowInterruptedTurnBar);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Interrupted_turn_waits_for_the_person_when_auto_resume_is_off()
    {
        var (window, vm, item, factory) = OpenRestoredAgent(interrupted: true, autoResume: false);
        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => factory.Created.Count > 0);
            var session = factory.Created[^1];
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            await WaitUntilAsync(() => vm.ShowInterruptedTurnBar);

            var expected = AppLangResources.Get(AppLangResourceKind.AgentGuiResumeInterruptedTurnPrompt);
            Assert.DoesNotContain(session.SentPrompts, p => p.Text == expected);
            Assert.True(item.PendingTurn);

            vm.ContinueInterruptedTurnCommand.Execute(null);
            await WaitUntilAsync(() => session.SentPrompts.Any(p => p.Text == expected));
            Assert.False(vm.ShowInterruptedTurnBar);
            Assert.False(item.PendingTurn);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static (Window Window, AgentGuiTabViewModel ViewModel, Octopus.Core.Projects.ProjectItem Item, FakeAcpSessionFactory Factory) OpenRestoredAgent(
        bool interrupted,
        bool autoResume)
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-auto-resume-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.Agents.DefaultSurface = AgentSurface.Gui;
            s.Terminal.AutoResumeInterruptedTurns = autoResume;
        });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "auto-resume-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        var item = opener.OpenAgent("opencode")!;
        item.PendingTurn = interrupted;

        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1100, Height = 760, Content = view };
        window.Show();
        return (window, vm, item, fakeFactory);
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
