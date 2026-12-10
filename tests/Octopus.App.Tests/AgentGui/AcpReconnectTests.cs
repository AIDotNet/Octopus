using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Transport;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Issue #316: an ACP transport failure must stay a visible disconnected state, not a scrolled-away turn error.</summary>
public sealed class AcpReconnectTests
{
    [AvaloniaFact]
    public async Task Transport_close_mid_turn_keeps_the_session_disconnected_and_reconnect_visible()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-acp-reconnect-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "acp-reconnect-test");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();

        fakeFactory.ConfigureNext = session =>
        {
            session.PromptHandler = (_, _, _, _) =>
                throw new AcpConnectionClosedException("ACP transport closed.");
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

            vm.InputText = "run the build";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => !vm.IsTurnActive && vm.State != AgentGuiState.Working);

            // The transport is gone: the session stays disconnected instead of pretending to be ready, so both the header
            // and the composer strip keep offering Reconnect.
            Assert.Equal(AgentGuiState.Disconnected, vm.State);
            Assert.True(vm.ShowReconnect);
            Assert.False(string.IsNullOrWhiteSpace(vm.ErrorBanner));
            Assert.True(vm.HasErrorBanner);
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
