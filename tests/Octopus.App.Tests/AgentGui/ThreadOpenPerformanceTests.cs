using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

public sealed class ThreadOpenPerformanceTests
{
    [AvaloniaFact]
    public async Task Opening_a_thread_from_a_seeded_view_routes_text_to_the_new_composerAsync()
    {
        if (Environment.GetEnvironmentVariable("OCTOPUS_THREAD_OPEN_OUTPUT") is not { Length: > 0 } output) return;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var projects = AppHost.Get<IProjectService>();
        var root = Directory.CreateTempSubdirectory();
        var window = new MainWindow { Width = 1600, Height = 1000 };
        var models = new List<AgentGuiTabViewModel>();
        var samples = new List<object>();
        var launch = new AgentLaunchOptions { Surface = AgentSurface.Gui };
        try
        {
            window.Show();
            var project = projects.AddProject(root.FullName, "thread-open");
            Frames.Pump();
            AgentGuiTabView? previous = null;
            for (var i = 0; i <= 10; i++)
            {
                var old = previous?.FindControl<TextBox>("ComposerInput");
                if (previous is not null)
                {
                    Assert.True(HasMarker(previous));
                    Assert.True(string.IsNullOrEmpty(old?.Text));
                }
                var bytes = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                var item = opener.OpenAgent("claude", launch) ?? throw new InvalidOperationException();
                var action = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
                var created = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var model = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
                models.Add(model);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var laidOut = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var input = Assert.IsType<TextBox>(view.FindControl<TextBox>("ComposerInput"));
                var autoFocus = input.IsFocused;
                if (!autoFocus) Assert.True(input.Focus());
                window.KeyTextInput("x");
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                using var frame = window.CaptureRenderedFrame();
                var echo = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
                Assert.NotNull(frame);
                Assert.True(view.IsEffectivelyVisible && view.IsAttachedToVisualTree());
                Assert.True(input.IsFocused && input.IsEffectivelyVisible && input.Bounds.Height > 0);
                Assert.Equal("x", input.Text);
                Assert.Equal("x", model.InputText);
                Assert.NotSame(view, previous);
                Assert.True(previous is null || !previous.IsAttachedToVisualTree() || !previous.IsEffectivelyVisible);
                Assert.True(string.IsNullOrEmpty(old?.Text));
                Assert.False(HasMarker(view));
                if (previous is not null) samples.Add(new { i, action, created, laidOut, echo, allocated, autoFocus });
                input.Clear();
                Assert.True(Frames.Until(() => model.State == AgentGuiState.Ready));
                var session = factory.Created[^1];
                session.PromptHandler = (s, _, _, _) =>
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", "The repository is unchanged.", null));
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                };
                model.InputText = "replay:seed";
                await model.SendPromptAsync();
                Assert.True(Frames.Until(() => HasMarker(view)));
                previous = view;
            }
            File.WriteAllText(output, JsonSerializer.Serialize(samples));
        }
        finally
        {
            window.Close();
            foreach (var model in models) model.Dispose();
            Dispatcher.UIThread.RunJobs();
            root.Delete(true);
        }

        static bool HasMarker(AgentGuiTabView view) => view.GetVisualDescendants().OfType<BoundMarkdown>()
            .Any(m => m.IsEffectivelyVisible && m.Bounds.Height > 0 && m.Block?.StaticText?.Contains("unchanged", StringComparison.Ordinal) == true);
    }
}
